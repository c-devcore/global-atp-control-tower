using GlobalAtp.Api.Domain;
using GlobalAtp.Api.Infrastructure.Caching;
using GlobalAtp.Api.Infrastructure.Locking;
using GlobalAtp.Api.Infrastructure.Observability;
using GlobalAtp.Api.Infrastructure.Persistence;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace GlobalAtp.Api.Features.Disruptions;

public sealed class DisruptionSagaStateMachine : MassTransitStateMachine<DisruptionSagaState>
{
    public State Resolved { get; private set; } = null!;
    public State Escalated { get; private set; } = null!;
    public State Faulted { get; private set; } = null!;

    public Event<InboundShipmentDelayed> ShipmentDelayed { get; private set; } = null!;

    public DisruptionSagaStateMachine()
    {
        InstanceState(x => x.CurrentState);

        Event(() => ShipmentDelayed, x => x.CorrelateById(ctx => ctx.Message.CorrelationId));

        Initially(
            When(ShipmentDelayed)
                .Then(ctx =>
                {
                    ctx.Saga.TenantId = ctx.Message.TenantId;
                    ctx.Saga.AsnNumber = ctx.Message.AsnNumber;
                    ctx.Saga.DelayDays = ctx.Message.DelayDays;
                    ctx.Saga.Reason = ctx.Message.Reason;
                    ctx.Saga.CreatedAtUtc = ctx.Message.OccurredAtUtc;
                })
                .Activity(x => x.OfType<EvaluateDisruptionMitigationActivity>())
                .IfElse(ctx => ctx.Saga.BreachedOrdersCount > 0,
                    escalate => escalate.TransitionTo(Escalated),
                    resolve => resolve.TransitionTo(Resolved)));

        // Safely ignore duplicate redeliveries once the saga has already reached a terminal state
        During(Resolved, Escalated, Faulted,
            Ignore(ShipmentDelayed));
    }
}

public sealed partial class EvaluateDisruptionMitigationActivity(
    AtpDbContext db,
    IAtpCacheService cache,
    IDistributedLockService lockService,
    ILogger<EvaluateDisruptionMitigationActivity> logger)
    : IStateMachineActivity<DisruptionSagaState, InboundShipmentDelayed>
{
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ASN {AsnNumber} not found for disruption correlation {CorrelationId}")]
    private partial void LogAsnNotFound(string asnNumber, Guid correlationId);

    public void Probe(ProbeContext context) => context.CreateScope("evaluate-disruption-mitigation");
    public void Accept(StateMachineVisitor visitor) => visitor.Visit(this);

    public async Task Execute(
        BehaviorContext<DisruptionSagaState, InboundShipmentDelayed> context,
        IBehavior<DisruptionSagaState, InboundShipmentDelayed> next)
    {
        var msg = context.Message;

        // 1. Lookup shipment first (read-only) to resolve the target SKU for locking
        var shipmentLookup = await db.InboundShipments
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.AsnNumber == msg.AsnNumber, context.CancellationToken);

        if (shipmentLookup is null)
        {
            LogAsnNotFound(msg.AsnNumber, msg.CorrelationId);
            context.Saga.Sku = "UNKNOWN";
            context.Saga.MitigationSummary = $"ASN {msg.AsnNumber} not found; no inventory impacted.";
            context.Saga.CompletedAtUtc = DateTimeOffset.UtcNow;
            await next.Execute(context);
            return;
        }

        var positionMeta = await db.InventoryPositions
            .AsNoTracking()
            .Where(x => x.Id == shipmentLookup.InventoryPositionId)
            .Select(x => new { x.TenantId, x.Sku })
            .FirstAsync(context.CancellationToken);

        // 2. Acquire the SAME SKU-wide RedLock used by AllocateOrder and ReserveStock
        var lockResource = $"lock:atp:global:{positionMeta.TenantId}:{positionMeta.Sku}";
        await using var distributedLock = await lockService.TryAcquireAsync(
            lockResource,
            expiryTime: TimeSpan.FromSeconds(15),
            waitTime: TimeSpan.FromSeconds(5),
            retryTime: TimeSpan.FromMilliseconds(50),
            context.CancellationToken);

        if (distributedLock is null)
        {
            // Force MassTransit retry with backoff rather than proceeding with stale reads
            throw new InvalidOperationException($"Contention timeout acquiring lock {lockResource} during disruption saga.");
        }

        // 3. Re-query tracked entities INSIDE the critical section to guarantee fresh RowVersion & ATP
        var shipment = await db.InboundShipments
            .FirstAsync(x => x.Id == shipmentLookup.Id, context.CancellationToken);

        var allSkuPositions = await db.InventoryPositions
            .Include(x => x.ChannelAllocations)
            .Include(x => x.InboundShipments)
            .Where(x => x.TenantId == positionMeta.TenantId && x.Sku == positionMeta.Sku)
            .ToListAsync(context.CancellationToken);

        var primaryPosition = allSkuPositions.First(x => x.Id == shipment.InventoryPositionId);
        var alternatePositions = allSkuPositions.Where(p => p.Id != primaryPosition.Id).ToList();

        // 4. Order by Earliest Due Date (RequestedDeliveryDate) so near-term commitments get first claim on supply
        // 4. Order by Earliest Due Date (RequestedDeliveryDate) so near-term commitments get first claim on supply
        var activeReservations = await db.StockReservations
            .Where(r => r.InventoryPositionId == primaryPosition.Id && r.Status == ReservationStatus.Active)
            .OrderBy(r => r.RequestedDeliveryDate)
            .ThenBy(r => r.CreatedAtUtc)
            .ToListAsync(context.CancellationToken);

        var affectedOrderRefs = activeReservations
            .Select(r => r.ParentOrderReference)
            .Distinct()
            .ToList();

        var maxLegByOrder = affectedOrderRefs.Count == 0
            ? new Dictionary<string, int>()
            : await db.StockReservations
                .Where(r => r.TenantId == primaryPosition.TenantId && affectedOrderRefs.Contains(r.ParentOrderReference))
                .GroupBy(r => r.ParentOrderReference)
                .Select(g => new { ParentOrderReference = g.Key, MaxLeg = g.Max(x => x.LegNumber) })
                .ToDictionaryAsync(x => x.ParentOrderReference, x => x.MaxLeg, context.CancellationToken);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var reallocatedCount = 0;
        var breachedCount = 0;
        var revenueAtRisk = 0m;
        var cumulativeCommittedDemand = 0;

        foreach (var res in activeReservations)
        {
            // Evaluate total supply actually available by this specific order's requested delivery date
            // (ReportShipmentDelay has already shifted the delayed ASN's EstimatedArrivalDate)
            var supplyAvailableByDueDate = primaryPosition.CalculateGrossAvailablePool(res.RequestedDeliveryDate, today);

            if (cumulativeCommittedDemand + res.Quantity <= supplyAvailableByDueDate)
            {
                // Still covered on time despite the shipment delay; keep reservation intact
                cumulativeCommittedDemand += res.Quantity;
                continue;
            }

            if (alternatePositions.Count > 0)
            {
                var routingEval = MarginRoutingEngine.Evaluate(
                    alternatePositions,
                    res.Region,
                    res.Channel,
                    res.Quantity,
                    allowCrossBorderSplit: true,
                    res.RequestedDeliveryDate,
                    today);

                db.MarginAuditLogs.Add(new MarginAuditLog(
                    Guid.NewGuid(),
                    primaryPosition.TenantId,
                    res.ParentOrderReference,
                    primaryPosition.Sku,
                    res.Region,
                    res.Channel,
                    res.Quantity,
                    routingEval.Outcome,
                    routingEval.GrossMarginBeforeShippingUsd,
                    routingEval.TotalShippingCostUsd,
                    routingEval.NetMarginPercent,
                    routingEval.MarginSavedUsd,
                    $"[Disruption Reroute {shipment.AsnNumber}] {routingEval.Rationale}"));

                if (routingEval.IsApproved)
                {
                    // Phase 1: Pure validation across all legs BEFORE mutating any tracked InventoryPosition
                    var allLegsValid = routingEval.Legs.All(leg =>
                    {
                        var targetDc = alternatePositions.First(p => p.Id == leg.InventoryPositionId);
                        return targetDc.CanReserve(res.Channel, leg.AllocatedQuantity, res.RequestedDeliveryDate, today).IsSuccess;
                    });

                    if (allLegsValid)
                    {
                        // Phase 2: Commit reservations atomically now that all legs are verified
                        foreach (var leg in routingEval.Legs)
                        {
                            var targetDc = alternatePositions.First(p => p.Id == leg.InventoryPositionId);
                            targetDc.Reserve(res.Channel, leg.AllocatedQuantity, res.Type, res.RequestedDeliveryDate, today);
                        }

                        primaryPosition.ReleaseReservation(res.Channel, res.Type, res.Quantity);

                        var firstLeg = routingEval.Legs[0];
                        var firstDc = alternatePositions.First(p => p.Id == firstLeg.InventoryPositionId);
                        var firstLegMargin = Math.Round(
                            (firstDc.UnitGrossMarginUsd - firstLeg.UnitShippingCostUsd) * firstLeg.AllocatedQuantity, 2);

                        var currentMaxLeg = maxLegByOrder.GetValueOrDefault(res.ParentOrderReference, res.LegNumber);

                        res.ReallocateTo(
                            firstDc.Id,
                            firstDc.Region,
                            firstLeg.AllocatedQuantity,
                            firstLegMargin);

                        for (var i = 1; i < routingEval.Legs.Count; i++)
                        {
                            var extraLeg = routingEval.Legs[i];
                            var extraDc = alternatePositions.First(p => p.Id == extraLeg.InventoryPositionId);
                            var extraMargin = Math.Round(
                                (extraDc.UnitGrossMarginUsd - extraLeg.UnitShippingCostUsd) * extraLeg.AllocatedQuantity, 2);

                            var nextLegNumber = ++currentMaxLeg;
                            maxLegByOrder[res.ParentOrderReference] = nextLegNumber;

                            db.StockReservations.Add(new StockReservation(
                                Guid.NewGuid(),
                                primaryPosition.TenantId,
                                extraDc.Id,
                                res.ParentOrderReference,
                                legNumber: nextLegNumber,
                                primaryPosition.Sku,
                                extraDc.Region,
                                res.Channel,
                                extraLeg.AllocatedQuantity,
                                res.Type,
                                res.RequestedDeliveryDate,
                                extraMargin));
                        }

                        reallocatedCount++;
                        continue;
                    }
                }
                else if (routingEval.MarginSavedUsd > 0)
                {
                    ControlTowerTelemetry.RecordMarginBlocked(primaryPosition.Sku, routingEval.MarginSavedUsd);
                }
            }

            primaryPosition.ReleaseReservation(res.Channel, res.Type, res.Quantity);
            res.MarkBreached();
            breachedCount++;
            revenueAtRisk += primaryPosition.UnitRetailPriceUsd * res.Quantity;
        }

        context.Saga.Sku = primaryPosition.Sku;
        context.Saga.AffectedUnits = shipment.Quantity;
        context.Saga.ReallocatedOrdersCount = reallocatedCount;
        context.Saga.BreachedOrdersCount = breachedCount;
        context.Saga.RevenueAtRiskUsd = Math.Round(revenueAtRisk, 2);
        context.Saga.MitigationSummary = $"ASN {shipment.AsnNumber} delayed by {msg.DelayDays}d ({shipment.Quantity} units). Reallocated: {reallocatedCount} order(s), SLA Breaches: {breachedCount} order(s).";
        context.Saga.CompletedAtUtc = DateTimeOffset.UtcNow;

        if (breachedCount > 0)
        {
            await context.Publish(new ExecutiveEscalationRaised(
                CorrelationId: context.Saga.CorrelationId,
                TenantId: context.Saga.TenantId,
                AsnNumber: context.Saga.AsnNumber,
                Sku: context.Saga.Sku,
                BreachedOrdersCount: breachedCount,
                RevenueAtRiskUsd: context.Saga.RevenueAtRiskUsd,
                EscalationMessage: $"SLA breach on {breachedCount} order(s) (${context.Saga.RevenueAtRiskUsd:N2} revenue at risk) due to {context.Saga.AsnNumber} delay."),
                context.CancellationToken);
        }

        await next.Execute(context);
        
        ControlTowerTelemetry.RecordDisruptionMitigated(primaryPosition.Sku, reallocatedCount, breachedCount);
        await cache.InvalidateSkuAsync(primaryPosition.TenantId, primaryPosition.Sku, context.CancellationToken);

    }

    public Task Faulted<TException>(
        BehaviorExceptionContext<DisruptionSagaState, InboundShipmentDelayed, TException> context,
        IBehavior<DisruptionSagaState, InboundShipmentDelayed> next)
        where TException : Exception => next.Faulted(context);
}
