using GlobalAtp.Api.Domain;
using GlobalAtp.Api.Infrastructure.Caching;
using GlobalAtp.Api.Infrastructure.Persistence;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using GlobalAtp.Api.Infrastructure.Observability;

namespace GlobalAtp.Api.Features.Disruptions;

public sealed class DisruptionSagaStateMachine : MassTransitStateMachine<DisruptionSagaState>
{
    public State Resolved { get; private set; } = null!;
    public State Escalated { get; private set; } = null!;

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
                    escalate => escalate
                        .PublishAsync(ctx => ctx.Init<ExecutiveEscalationRaised>(new
                        {
                            ctx.Saga.CorrelationId,
                            ctx.Saga.TenantId,
                            ctx.Saga.AsnNumber,
                            ctx.Saga.Sku,
                            ctx.Saga.BreachedOrdersCount,
                            ctx.Saga.RevenueAtRiskUsd,
                            EscalationMessage = $"SLA breach on {ctx.Saga.BreachedOrdersCount} order(s) (${ctx.Saga.RevenueAtRiskUsd:N2} revenue at risk) due to {ctx.Saga.AsnNumber} delay."
                        }))
                        .TransitionTo(Escalated),
                    resolve => resolve
                        .TransitionTo(Resolved)));
    }
}

public sealed partial class EvaluateDisruptionMitigationActivity(
    AtpDbContext db,
    IAtpCacheService cache,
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
        var shipment = await db.InboundShipments
            .FirstOrDefaultAsync(x => x.AsnNumber == msg.AsnNumber, context.CancellationToken);

        if (shipment is null)
        {
            LogAsnNotFound(msg.AsnNumber, msg.CorrelationId);
            context.Saga.Sku = "UNKNOWN";
            context.Saga.MitigationSummary = $"ASN {msg.AsnNumber} not found; no inventory impacted.";
            context.Saga.CompletedAtUtc = DateTimeOffset.UtcNow;
            await next.Execute(context);
            return;
        }

        shipment.ApplyDelay(msg.DelayDays, msg.Reason);

        var primaryPosition = await db.InventoryPositions
            .Include(x => x.ChannelAllocations)
            .Include(x => x.InboundShipments)
            .FirstAsync(x => x.Id == shipment.InventoryPositionId, context.CancellationToken);

        var allSkuPositions = await db.InventoryPositions
            .Include(x => x.ChannelAllocations)
            .Include(x => x.InboundShipments)
            .Where(x => x.TenantId == primaryPosition.TenantId && x.Sku == primaryPosition.Sku)
            .ToListAsync(context.CancellationToken);

        var activeReservations = await db.StockReservations
            .Where(r => r.InventoryPositionId == primaryPosition.Id && r.Status == ReservationStatus.Active)
            .OrderBy(r => r.CreatedAtUtc)
            .ToListAsync(context.CancellationToken);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var reallocatedCount = 0;
        var breachedCount = 0;
        var revenueAtRisk = 0m;

        var physicalUnprotected = Math.Max(0, primaryPosition.OnHandQuantity - primaryPosition.SafetyStockBuffer);
        var cumulativeDemand = 0;

        foreach (var res in activeReservations)
        {
            cumulativeDemand += res.Quantity;
            if (cumulativeDemand <= physicalUnprotected)
                continue;

            var alternateDc = allSkuPositions
                .Where(p => p.Id != primaryPosition.Id)
                .FirstOrDefault(p => p.CalculateChannelAtp(res.Channel, res.RequestedDeliveryDate, today) >= res.Quantity);

            if (alternateDc is not null)
            {
                var reserveResult = alternateDc.Reserve(
                    res.Channel, res.Quantity, res.Type, res.RequestedDeliveryDate, today);

                if (reserveResult.IsSuccess)
                {
                    res.ReallocateTo(alternateDc.Id, alternateDc.Region);
                    reallocatedCount++;
                    continue;
                }
            }

            res.MarkBreached();
            breachedCount++;
            revenueAtRisk += primaryPosition.UnitRetailPriceUsd * res.Quantity;
        }

        await db.SaveChangesAsync(context.CancellationToken);
        ControlTowerTelemetry.RecordDisruptionMitigated(primaryPosition.Sku, reallocatedCount, breachedCount);
        await cache.InvalidateSkuAsync(primaryPosition.TenantId, primaryPosition.Sku, context.CancellationToken);

        context.Saga.Sku = primaryPosition.Sku;
        context.Saga.AffectedUnits = shipment.Quantity;
        context.Saga.ReallocatedOrdersCount = reallocatedCount;
        context.Saga.BreachedOrdersCount = breachedCount;
        context.Saga.RevenueAtRiskUsd = Math.Round(revenueAtRisk, 2);
        context.Saga.MitigationSummary = $"ASN {shipment.AsnNumber} delayed by {msg.DelayDays}d ({shipment.Quantity} units). Reallocated: {reallocatedCount} order(s), SLA Breaches: {breachedCount} order(s).";
        context.Saga.CompletedAtUtc = DateTimeOffset.UtcNow;

        await next.Execute(context);
    }

    public Task Faulted<TException>(
        BehaviorExceptionContext<DisruptionSagaState, InboundShipmentDelayed, TException> context,
        IBehavior<DisruptionSagaState, InboundShipmentDelayed> next)
        where TException : Exception => next.Faulted(context);
}
