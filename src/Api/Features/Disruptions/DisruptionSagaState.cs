using MassTransit;

namespace GlobalAtp.Api.Features.Disruptions;

public sealed class DisruptionSagaState : SagaStateMachineInstance
{
    public Guid CorrelationId { get; set; }
    public string CurrentState { get; set; } = string.Empty;

    public string TenantId { get; set; } = string.Empty;
    public string AsnNumber { get; set; } = string.Empty;
    public string Sku { get; set; } = string.Empty;
    public int DelayDays { get; set; }
    public string Reason { get; set; } = string.Empty;

    public int AffectedUnits { get; set; }
    public int ReallocatedOrdersCount { get; set; }
    public int BreachedOrdersCount { get; set; }
    public decimal RevenueAtRiskUsd { get; set; }
    public string MitigationSummary { get; set; } = string.Empty;

    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
}
