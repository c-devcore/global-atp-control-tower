namespace GlobalAtp.Api.Features.Disruptions;

public sealed record InboundShipmentDelayed(
    Guid CorrelationId,
    string TenantId,
    string AsnNumber,
    int DelayDays,
    string Reason,
    DateTimeOffset OccurredAtUtc);

public sealed record DisruptionMitigationEvaluated(
    Guid CorrelationId,
    string TenantId,
    string AsnNumber,
    string Sku,
    int AffectedUnits,
    int ReallocatedOrdersCount,
    int BreachedOrdersCount,
    decimal RevenueAtRiskUsd,
    string Summary);

public sealed record ExecutiveEscalationRaised(
    Guid CorrelationId,
    string TenantId,
    string AsnNumber,
    string Sku,
    int BreachedOrdersCount,
    decimal RevenueAtRiskUsd,
    string EscalationMessage);
