namespace GlobalAtp.Api.Domain;

public enum RoutingDecisionOutcome
{
    ApprovedDomestic = 1,
    ApprovedCrossBorder = 2,
    BlockedMarginGuardrail = 3
}

public sealed class MarginAuditLog
{
    private MarginAuditLog() { }

    public MarginAuditLog(
        Guid id,
        string tenantId,
        string orderReference,
        string sku,
        Region destinationRegion,
        SalesChannel channel,
        int requestedQuantity,
        RoutingDecisionOutcome outcome,
        decimal grossMarginBeforeShippingUsd,
        decimal estimatedShippingCostUsd,
        decimal netMarginPercent,
        decimal marginSavedUsd,
        string rationale)
    {
        Id = id;
        TenantId = tenantId;
        OrderReference = orderReference;
        Sku = sku;
        DestinationRegion = destinationRegion;
        Channel = channel;
        RequestedQuantity = requestedQuantity;
        Outcome = outcome;
        GrossMarginBeforeShippingUsd = grossMarginBeforeShippingUsd;
        EstimatedShippingCostUsd = estimatedShippingCostUsd;
        NetMarginPercent = netMarginPercent;
        MarginSavedUsd = marginSavedUsd;
        Rationale = rationale;
        CreatedAtUtc = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }
    public string TenantId { get; private set; } = string.Empty;
    public string OrderReference { get; private set; } = string.Empty;
    public string Sku { get; private set; } = string.Empty;
    public Region DestinationRegion { get; private set; }
    public SalesChannel Channel { get; private set; }
    public int RequestedQuantity { get; private set; }
    public RoutingDecisionOutcome Outcome { get; private set; }
    public decimal GrossMarginBeforeShippingUsd { get; private set; }
    public decimal EstimatedShippingCostUsd { get; private set; }
    public decimal NetMarginPercent { get; private set; }
    public decimal MarginSavedUsd { get; private set; }
    public string Rationale { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; private set; }
}
